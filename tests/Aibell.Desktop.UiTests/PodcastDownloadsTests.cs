using System.Security.Cryptography;
using System.Text;
using Aibell.Application.Podcasts;
using Aibell.Desktop.ViewModels;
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

public sealed class PodcastDownloadsTests
{
    private string directory = null!;
    private SqliteTrackRepository repository = null!;
    private PodcastDownloadStore store = null!;
    private PodcastsViewModel model = null!;
    private PodcastsWindow window = null!;
    private OfflineReader reader = null!;
    private GatedDownloader downloader = null!;
    private Player player = null!;
    private Guid alpha, beta;

    [SetUp]
    public async Task SetUp()
    {
        directory = Path.Combine(Path.GetTempPath(), "aibell-downloads-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        repository = new(Path.Combine(directory, "library.db"));
        store = new(Path.Combine(directory, "downloads"));
        alpha = Guid.NewGuid(); beta = Guid.NewGuid();
        await repository.AddSubscriptionAsync(new(alpha, new Uri("https://example.invalid/alpha.rss"), "Alpha science", "", DateTimeOffset.UtcNow),
            [new(alpha, "same-id", "Alpha discovery", new Uri("https://example.invalid/alpha.mp3"), Published: new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero)),
             new(alpha, "pending", "Future download", new Uri("https://example.invalid/pending.mp3")),
             new(alpha, "missing", "Missing file", new Uri("https://example.invalid/missing.mp3"))]);
        await repository.AddSubscriptionAsync(new(beta, new Uri("https://example.invalid/beta.rss"), "Beta history", "", DateTimeOffset.UtcNow),
            [new(beta, "same-id", "Beta discovery", new Uri("https://example.invalid/beta.mp3"), Published: new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero))]);
        await SeedDownload(alpha, "same-id"); await SeedDownload(beta, "same-id");
        Uri missing = store.PrepareDestination(alpha, FileName("missing"));
        await repository.RecordDownloadAsync(alpha, "missing", missing.LocalPath, 3, DateTimeOffset.UtcNow);
        reader = new(); downloader = new(); player = new();
        model = new(new PodcastService(repository, reader, downloader, store), player);
        window = new(model) { Width = 1100, Height = 760 };
        window.Show(); await model.LoadAsync(); await model.WhenEpisodesLoadedAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        downloader.Release.TrySetResult(); reader.Blocked?.TrySetCanceled();
        await window.ShutdownAsync(); window.Close();
        await repository.DisposeAsync(); SqliteConnection.ClearAllPools(); Directory.Delete(directory, true);
    }

    [AvaloniaTest]
    public async Task DownloadsTab_ShowsExistingFilesAcrossShows_AndSearchesOffline()
    {
        Click("PodcastDownloadsTab");
        await UiTestWait.UntilAsync(() => model.IsDownloadsView && !model.IsDownloadsLoading && model.Episodes.Count == 2, 5);
        Assert.That(model.SelectedSubscription, Is.Null);
        Assert.That(model.IsCatalogTabActive || model.IsMyPodcastsTabActive, Is.False);
        Assert.That(model.Episodes.Select(row => row.ShowTitle), Is.EquivalentTo(new[] { "Alpha science", "Beta history" }));
        Assert.That(model.Episodes.All(row => row.IsDownloaded), Is.True);
        Assert.That(model.Episodes.First().Episode.SubscriptionId, Is.EqualTo(beta));
        model.SearchText = "ALPHA SCIENCE";
        Assert.That(model.Episodes.Single().Episode.SubscriptionId, Is.EqualTo(alpha));
        model.SelectedEpisode = model.Episodes.Single();
        await model.LoadAsync(); await model.WhenEpisodesLoadedAsync();
        Assert.That(model.IsDownloadsView, Is.True);
        Assert.That(model.Episodes.Single().Episode.SubscriptionId, Is.EqualTo(alpha));
        Assert.That(model.SelectedEpisode?.Episode.SubscriptionId, Is.EqualTo(alpha));
        model.ClearSearch(); model.EpisodeSortIndex = 1;
        Assert.That(model.Episodes.First().Episode.SubscriptionId, Is.EqualTo(alpha));
        Assert.That(reader.Requests, Is.Zero);
        Assert.That(downloader.Requests, Is.Zero);
    }

    [AvaloniaTest]
    public async Task DownloadsSidebar_FiltersByShowCombinesWithSearch_AndPreservesSelectionOnReload()
    {
        await model.ShowDownloadsAsync();
        Dispatcher.UIThread.RunJobs();
        ListBox sidebar = window.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "DownloadedPodcastList");
        Assert.That(sidebar.IsEffectivelyVisible, Is.True);
        Assert.That(model.DownloadedPodcasts, Has.Count.EqualTo(3));
        Assert.That(model.DownloadedPodcasts.First().Count, Is.EqualTo(2));
        sidebar.SelectedItem = model.DownloadedPodcasts.Single(choice => choice.Id == alpha);
        Assert.That(model.Episodes.Single().Episode.SubscriptionId, Is.EqualTo(alpha));
        Assert.That(model.SelectedSubscription, Is.Null, "Filtering must stay in the Downloads workspace.");
        model.SearchText = "Beta";
        Assert.That(model.Episodes, Is.Empty);
        Assert.That(model.HasNoMatches, Is.True);
        Assert.That(model.DownloadedPodcasts.Single(choice => choice.Id == alpha).Count, Is.EqualTo(1));
        model.ClearSearch();
        await model.LoadAsync(); await model.WhenEpisodesLoadedAsync();
        Assert.That(model.SelectedDownloadedPodcast?.Id, Is.EqualTo(alpha));
        Assert.That(model.Episodes.Single().Episode.SubscriptionId, Is.EqualTo(alpha));
        model.ClearFilters();
        Assert.That(model.SelectedDownloadedPodcast?.Id, Is.Null);
        Assert.That(model.Episodes, Has.Count.EqualTo(2));
        window.Width = 480; Dispatcher.UIThread.RunJobs();
        ComboBox compact = window.GetVisualDescendants().OfType<ComboBox>().Single(combo => combo.Name == "DownloadedPodcastChoice");
        Assert.That(compact.IsEffectivelyVisible, Is.True, "The same filter stays available at narrow widths.");
        compact.SelectedItem = model.DownloadedPodcasts.Single(choice => choice.Id == beta);
        Assert.That(model.Episodes.Single().Episode.SubscriptionId, Is.EqualTo(beta));
        Assert.That(reader.Requests, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Downloads_PlayAndDeleteUseTheRowsOwningShow_WithDuplicateEpisodeIds()
    {
        await model.ShowDownloadsAsync();
        PodcastEpisodeItem row = model.Episodes.Single(item => item.Episode.SubscriptionId == beta);
        await model.PlayAsync(row);
        Assert.That(player.Requests.Single().Show, Is.EqualTo("Beta history"));
        Assert.That(player.Requests.Single().File, Is.EqualTo(new Uri(row.Episode.LocalPath!)));
        Assert.That(model.IsDownloadsView, Is.True);
        Assert.That(model.SelectedSubscription, Is.Null);
        Assert.That(await model.FileRemovalBlockReasonAsync(row), Is.Not.Null, "An episode currently in the player remains protected.");
        player.Active = null;
        model.SelectedDownloadedPodcast = model.DownloadedPodcasts.Single(choice => choice.Id == beta);
        model.SearchText = "Beta";
        await model.DeleteDownloadAsync(row);
        Assert.That(File.Exists(player.Requests.Single().File.LocalPath), Is.False);
        Assert.That(model.Episodes, Is.Empty);
        Assert.That(model.HasNoMatches, Is.True, "Alpha still exists but does not match the search.");
        Assert.That(model.SelectedDownloadedPodcast?.Id, Is.Null, "Removing a show's last download returns the sidebar to All podcasts.");
        Assert.That(model.DownloadedPodcasts.Any(choice => choice.Id == beta), Is.False);
        model.ClearFilters();
        Assert.That(model.Episodes.Single().Episode.SubscriptionId, Is.EqualTo(alpha));
        await model.DeleteDownloadAsync(model.Episodes.Single());
        Assert.That(model.Episodes, Is.Empty);
        Assert.That(model.HasEpisodes || model.HasNoMatches, Is.False);
        Assert.That(model.EmptyEpisodesText, Does.StartWith("No downloaded episodes"));
        Assert.That((await repository.ListEpisodesAsync(alpha)).Single(item => item.EpisodeId == "same-id").LocalPath, Is.Null);
        Assert.That((await repository.ListEpisodesAsync(beta)).Single().LocalPath, Is.Null);
        Assert.That(await repository.ListSubscriptionsAsync(), Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task Downloads_UpdatesWhenBackgroundDownloadFinishes_AndLinksToItsShow()
    {
        await model.OpenPodcastAsync(new PodcastCardViewModel(model.Subscriptions.Single(sub => sub.Id == alpha)));
        PodcastEpisodeItem pending = model.Episodes.Single(row => row.EpisodeId == "pending");
        Task download = model.DownloadAsync(pending);
        await downloader.Started.Task;
        await model.ShowDownloadsAsync();
        Assert.That(model.Episodes, Has.Count.EqualTo(2));
        model.SelectedDownloadedPodcast = model.DownloadedPodcasts.Single(choice => choice.Id == alpha);
        downloader.Release.SetResult();
        await download;
        Assert.That(model.Episodes, Has.Count.EqualTo(2));
        Assert.That(model.SelectedDownloadedPodcast?.Id, Is.EqualTo(alpha));
        Assert.That(model.DownloadedPodcasts.First().Count, Is.EqualTo(3));
        Assert.That(model.DownloadedPodcasts.Single(choice => choice.Id == alpha).Count, Is.EqualTo(2));
        PodcastEpisodeItem finished = model.Episodes.Single(row => row.EpisodeId == "pending");
        Assert.That(finished.ShowTitle, Is.EqualTo("Alpha science"));
        Dispatcher.UIThread.RunJobs();
        Click("OpenDownloadedPodcast", finished);
        await model.WhenEpisodesLoadedAsync();
        Assert.That(model.IsDownloadsView, Is.False);
        Assert.That(model.IsDetailsOpen, Is.True);
        Assert.That(model.SelectedSubscription?.Id, Is.EqualTo(alpha));
        Assert.That(model.Episodes.All(row => row.Episode.SubscriptionId == alpha), Is.True);
        Assert.That(reader.Requests, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Downloads_AbandonedFeedPreviewCannotOverwriteTheOfflineList()
    {
        reader.Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task preview = model.OpenPodcastAsync(model.PodcastCards.First());
        Assert.That(model.IsPreviewLoading, Is.True);
        await model.ShowDownloadsAsync();
        reader.Blocked.SetResult(new(new PodcastFeed(new Uri("https://example.invalid/preview"), "Stale", "", []), []));
        await preview;
        Assert.That(model.IsDownloadsView, Is.True);
        Assert.That(model.Episodes, Has.Count.EqualTo(2));
        Assert.That(model.Episodes.All(row => row.IsDownloaded), Is.True);
    }

    private async Task SeedDownload(Guid show, string episode)
    {
        Uri file = store.PrepareDestination(show, FileName(episode));
        await File.WriteAllBytesAsync(file.LocalPath, [1, 2, 3]);
        await repository.RecordDownloadAsync(show, episode, file.LocalPath, 3, DateTimeOffset.UtcNow);
    }

    private static string FileName(string episode) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(episode)))[..16].ToLowerInvariant() + ".mp3";

    private void Click(string name, object? context = null)
    {
        Dispatcher.UIThread.RunJobs();
        Button button = window.GetVisualDescendants().OfType<Button>().Single(item => item.Name == name && (context is null || item.DataContext == context));
        Assert.That(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, Is.True);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private sealed class OfflineReader : IPodcastFeedReader
    {
        public int Requests { get; private set; }
        public TaskCompletionSource<PodcastFeedResult>? Blocked { get; set; }
        public Task<PodcastFeedResult> ReadAsync(PodcastFeedRequest request, CancellationToken cancellationToken = default)
        { Requests++; return Blocked?.Task ?? throw new AssertionException("Downloads must not request feeds."); }
    }

    private sealed class GatedDownloader : IPodcastEpisodeDownloader
    {
        public int Requests { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<PodcastDownloadResult> DownloadAsync(PodcastDownloadRequest request, CancellationToken cancellationToken = default)
        {
            Requests++; Started.TrySetResult(); await Release.Task.WaitAsync(cancellationToken);
            await File.WriteAllBytesAsync(request.Destination.LocalPath, [1, 2, 3], cancellationToken);
            return new(request.Destination, 3);
        }
    }

    private sealed class Player : IPodcastPlaybackHandoff, IPodcastPositionSource
    {
        public List<PodcastPlaybackRequest> Requests { get; } = [];
        public Uri? Active { get; set; }
        public Task PlayAsync(PodcastPlaybackRequest request, CancellationToken cancellationToken = default)
        { Requests.Add(request); Active = request.File; return Task.CompletedTask; }
        public ValueTask<PodcastPlaybackSnapshot?> GetPodcastPlaybackAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<PodcastPlaybackSnapshot?>(Active is { } file ? new(file, TimeSpan.Zero, true) : null);
    }
}
