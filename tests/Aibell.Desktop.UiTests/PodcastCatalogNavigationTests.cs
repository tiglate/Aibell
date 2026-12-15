using Aibell.Application.Podcasts;
using Aibell.Desktop.ViewModels;
using Aibell.Desktop.Services;
using Aibell.Domain.Podcasts;
using Aibell.Infrastructure.Podcasts;
using Aibell.Infrastructure.Storage;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Aibell.Desktop.UiTests;

public sealed class PodcastCatalogNavigationTests
{
    private string directory = null!;
    private SqliteTrackRepository repository = null!;
    private PodcastsViewModel model = null!;
    private PodcastsWindow window = null!;
    private FeedReader reader = null!;
    private Handoff handoff = null!;

    [SetUp]
    public void SetUp()
    {
        directory = Path.Combine(Path.GetTempPath(), "aibell-podcast-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        repository = new(Path.Combine(directory, "library.db"));
        reader = new();
        handoff = new();
        model = new(new PodcastService(repository, reader, new NoDownloads(), new PodcastDownloadStore(Path.Combine(directory, "downloads"))), handoff);
        window = new(model) { Width = 1200, Height = 800 };
    }

    [TearDown]
    public async Task TearDown()
    {
        reader.Blocked?.TrySetCanceled();
        await window.ShutdownAsync(); window.Close();
        await repository.DisposeAsync(); SqliteConnection.ClearAllPools(); Directory.Delete(directory, true);
    }

    [AvaloniaTest]
    public async Task Catalog_SearchLanguageAndCategory_WorkOfflineAndKeepCounts()
    {
        window.Show(); await model.LoadAsync(); Dispatcher.UIThread.RunJobs();
        Assert.That(model.IsDetailsOpen, Is.False);
        Assert.That(window.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "PodcastCardList").Items.Count, Is.EqualTo(PodcastCatalog.All.Count));
        model.SelectedLanguage = model.Languages.Single(choice => choice.Code == "it");
        model.SelectedCategory = model.Categories.Single(choice => choice.Key == "Science");
        Assert.That(model.PodcastCards.Count, Is.InRange(1, 5));
        Assert.That(model.PodcastCards.All(card => card.Language == "it" && card.Category == "Science"), Is.True);
        model.CatalogSearch = "nonexistent show";
        Assert.That(model.IsCatalogEmpty, Is.True);
        Assert.That(model.SelectedCategory?.Key, Is.EqualTo("Science"));
        Assert.That(model.SelectedCategory?.Count, Is.Zero);
        model.CatalogSearch = "scientificast";
        Assert.That(model.PodcastCards.Single().Title, Is.EqualTo("Scientificast"));
        Assert.That(reader.Requests, Is.Zero);
    }

    [AvaloniaTest]
    public async Task ClickCard_PreviewsEpisodesWithoutSubscribing_ThenSubscribeAndBackPreserveFilters()
    {
        window.Show(); await model.LoadAsync();
        model.SelectedLanguage = model.Languages.Single(choice => choice.Code == "pt-BR");
        model.CatalogSearch = "Compilado";
        PodcastCardViewModel card = model.PodcastCards.Single();
        Dispatcher.UIThread.RunJobs();
        Button open = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "OpenPodcastCard" && button.DataContext == card);
        open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UiTestWait.UntilAsync(() => model.IsDetailsOpen && !model.IsPreviewLoading && model.Episodes.Count == 1, 5);
        Assert.That(model.IsPreview, Is.True);
        Assert.That(await repository.ListSubscriptionsAsync(), Is.Empty);
        Assert.That(model.DetailsTitle, Is.EqualTo(card.Title));
        await model.SubscribeToPodcastAsync(card); await model.WhenEpisodesLoadedAsync();
        Assert.That(await repository.ListSubscriptionsAsync(), Has.Count.EqualTo(1));
        Assert.That(model.IsPreview, Is.False);
        Assert.That(model.SelectedSubscription?.Subscription.FeedUrl, Is.EqualTo(card.FeedUrl));
        Assert.That(model.Episodes.Single().Episode.SubscriptionId, Is.Not.EqualTo(Guid.Empty));
        model.BackToPodcasts();
        Assert.That(model.CatalogSearch, Is.EqualTo("Compilado"));
        Assert.That(model.SelectedLanguage?.Code, Is.EqualTo("pt-BR"));
        model.MyPodcastsOnly = true;
        Assert.That(model.PodcastCards.Single().FeedUrl, Is.EqualTo(card.FeedUrl));
        await model.SubscribeToPodcastAsync(card);
        Assert.That(await repository.ListSubscriptionsAsync(), Has.Count.EqualTo(1), "Opening an already subscribed show must not duplicate it.");
    }

    [AvaloniaTest]
    public async Task Preview_PlayButtonStreamsWithoutSubscribingOrDownloading()
    {
        window.Show(); await model.LoadAsync();
        PodcastCardViewModel card = model.PodcastCards.First();
        await model.OpenPodcastAsync(card);
        Dispatcher.UIThread.RunJobs();
        PodcastEpisodeItem episode = model.Episodes.Single();
        Button play = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PlayEpisode" && button.DataContext == episode);
        Assert.That(play.IsEffectivelyVisible && play.IsEffectivelyEnabled, Is.True);
        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UiTestWait.UntilAsync(() => handoff.Requests.Count == 1 && !model.IsPositionBusy, 5);
        Assert.That(handoff.Requests.Single().File, Is.EqualTo(episode.Episode.Enclosure));
        Assert.That(handoff.Requests.Single().Show, Is.EqualTo(card.Title));
        Assert.That(handoff.Requests.Single().Episode, Is.Null, "A stream is not registered as an owned download.");
        Assert.That(await repository.ListSubscriptionsAsync(), Is.Empty);
        Assert.That(episode.IsDownloaded, Is.False);
        Assert.That(Directory.Exists(Path.Combine(directory, "downloads")), Is.False);
        Assert.That(episode.IsPlaying, Is.True, "Remote enclosure identity must drive the Pause state too.");
        Dispatcher.UIThread.RunJobs();
        Button pause = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PauseEpisode" && button.DataContext == episode);
        Assert.That(pause.IsEffectivelyVisible && pause.IsEffectivelyEnabled, Is.True);
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UiTestWait.UntilAsync(() => handoff.Paused.Count == 1, 5);
        Assert.That(handoff.Paused.Single(), Is.EqualTo(episode.Episode.Enclosure));
        Assert.That(episode.ShowPlay, Is.True);
        await model.PlayLatestAsync();
        Assert.That(handoff.Requests, Has.Count.EqualTo(2));
        Assert.That(await repository.ListSubscriptionsAsync(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task MyPodcasts_AllowsMoreThanFiveManuallyAddedShows_AndReopensOffline()
    {
        for (int index = 0; index < 8; index++)
        {
            model.FeedUrl = $"https://example.invalid/custom-{index}.rss";
            await model.SubscribeAsync();
        }
        model.MyPodcastsOnly = true;
        Assert.That(model.Subscriptions, Has.Count.EqualTo(8));
        Assert.That(model.PodcastCards, Has.Count.EqualTo(8));
        Assert.That(model.Categories.Single(choice => choice.Key == "Other").Count, Is.EqualTo(8));
        int requests = reader.Requests;
        await model.LoadAsync();
        Assert.That(model.PodcastCards, Has.Count.EqualTo(8));
        Assert.That(reader.Requests, Is.EqualTo(requests), "Reloading My podcasts uses the local database.");
    }

    [AvaloniaTest]
    public async Task AbandonedPreview_CannotReplaceAnotherShowsEpisodesOrReopenDetails()
    {
        model.FeedUrl = "https://example.invalid/owned.rss";
        await model.SubscribeAsync(); await model.WhenEpisodesLoadedAsync();
        PodcastSubscriptionItem subscribed = model.SelectedSubscription!;
        reader.Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task preview = model.OpenPodcastAsync(model.PodcastCards.First());
        Assert.That(model.IsPreviewLoading, Is.True);
        model.SelectedSubscription = subscribed;
        await model.WhenEpisodesLoadedAsync();
        reader.Blocked.SetResult(new(new PodcastFeed(new Uri("https://example.invalid/stale"), "STALE", "", []), []));
        await preview;
        Assert.That(model.SelectedSubscription, Is.SameAs(subscribed));
        Assert.That(model.Episodes.Single().Episode.SubscriptionId, Is.EqualTo(subscribed.Id));
        Assert.That(model.IsPreview, Is.False);
        model.BackToPodcasts(); Assert.That(model.IsDetailsOpen, Is.False);
    }

    private sealed class FeedReader : IPodcastFeedReader
    {
        public int Requests { get; private set; }
        public TaskCompletionSource<PodcastFeedResult>? Blocked { get; set; }
        public Task<PodcastFeedResult> ReadAsync(PodcastFeedRequest request, CancellationToken cancellationToken = default)
        {
            Requests++;
            return Blocked?.Task ?? Task.FromResult(new PodcastFeedResult(new(request.Source, "Show " + request.Source.AbsolutePath, "Description",
                [new("episode", "An episode", new Uri("https://example.invalid/episode.mp3"), Published: DateTimeOffset.UtcNow)]), []));
        }
    }

    private sealed class NoDownloads : IPodcastEpisodeDownloader
    {
        public Task<PodcastDownloadResult> DownloadAsync(PodcastDownloadRequest request, CancellationToken cancellationToken = default) => throw new AssertionException("Browsing must not download episodes.");
    }

    private sealed class Handoff : IPodcastPlaybackHandoff, IPodcastPlaybackControl
    {
        public List<PodcastPlaybackRequest> Requests { get; } = [];
        public List<Uri> Paused { get; } = [];
        public Uri? PodcastPlayingFile { get; private set; }
        public event EventHandler? PodcastPlayingChanged;
        public double PodcastPlaybackRate { get; private set; } = 1;
        public Task SetPodcastPlaybackRateAsync(double rate, CancellationToken cancellationToken = default)
        { PodcastPlaybackRate = rate; return Task.CompletedTask; }
        public Task PlayAsync(PodcastPlaybackRequest request, CancellationToken cancellationToken = default)
        { Requests.Add(request); PodcastPlayingFile = request.File; PodcastPlayingChanged?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; }
        public Task PausePodcastAsync(Uri file, CancellationToken cancellationToken = default)
        { Paused.Add(file); PodcastPlayingFile = null; PodcastPlayingChanged?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; }
    }
}
