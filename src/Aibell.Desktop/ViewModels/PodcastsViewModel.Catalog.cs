using System.ComponentModel;
using Aibell.Desktop.Localization;
using Aibell.Domain.Podcasts;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Aibell.Desktop.ViewModels;

public sealed partial class PodcastsViewModel
{
    private readonly List<PodcastCardViewModel> catalogCards = [.. PodcastCatalog.All.Select(show => new PodcastCardViewModel(show))];
    private List<PodcastCardViewModel> personalCards = [];
    private bool updatingCategories;
    private int previewVersion;
    private CancellationTokenSource? previewOperation;

    public BulkObservableCollection<PodcastCardViewModel> PodcastCards { get; } = [];
    public BulkObservableCollection<PodcastCategoryChoice> Categories { get; } = [];
    public IReadOnlyList<PodcastLanguageChoice> Languages { get; } =
        [new(null, Loc.Get("Pod.AllLanguages")), new("pt-BR", "Português"), new("en", "English"), new("it", "Italiano")];

    [ObservableProperty] private string catalogSearch = "";
    [ObservableProperty] private string categorySearch = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCatalogTabActive), nameof(IsMyPodcastsTabActive))]
    private bool myPodcastsOnly;
    [ObservableProperty] private PodcastCategoryChoice? selectedCategory;
    [ObservableProperty] private PodcastLanguageChoice? selectedLanguage;
    [ObservableProperty] private int catalogSortIndex;
    [ObservableProperty] private bool isDetailsOpen;
    [ObservableProperty] private bool showAddFeed;
    [ObservableProperty] private PodcastCardViewModel? selectedPodcast;
    [ObservableProperty] private bool isPreviewLoading;
    [ObservableProperty] private bool unplayedOnly;
    [ObservableProperty] private int episodeSortIndex;

    public bool IsCatalogEmpty => PodcastCards.Count == 0;
    public bool IsPreview => SelectedPodcast is { IsSubscribed: false };
    public string DetailsTitle => SelectedPodcast?.Title ?? SelectedTitle;
    public string DetailsDescription => SelectedSubscription is { } sub && !IsPreview
        ? Application.Podcasts.PodcastNotes.ToPlainText(sub.Subscription.Description) : SelectedPodcast?.Description ?? "";

    partial void OnCatalogSearchChanged(string value) => FilterPodcasts();
    partial void OnCategorySearchChanged(string value) => FilterPodcasts();
    partial void OnMyPodcastsOnlyChanged(bool value) { BackToPodcasts(); FilterPodcasts(); }
    partial void OnSelectedCategoryChanged(PodcastCategoryChoice? value) { if (!updatingCategories) { BackToPodcasts(); FilterPodcasts(); } }
    partial void OnSelectedLanguageChanged(PodcastLanguageChoice? value) { BackToPodcasts(); FilterPodcasts(); }
    partial void OnCatalogSortIndexChanged(int value) => FilterPodcasts();
    partial void OnSelectedPodcastChanged(PodcastCardViewModel? value) => NotifyPodcastDetails();
    partial void OnUnplayedOnlyChanged(bool value) { OnPropertyChanged(nameof(IsFiltered)); ApplyEpisodeFilter(); }
    partial void OnEpisodeSortIndexChanged(int value) => ApplyEpisodeFilter();

    private void InitializePodcastCatalog()
    {
        SelectedLanguage = Languages[0];
        StatusMessage = Loc.Get("Pod.Catalog");
        FilterPodcasts();
    }

    private void RefreshPodcastCards()
    {
        foreach (PodcastCardViewModel card in catalogCards)
            card.Subscription = Subscriptions.FirstOrDefault(sub => sub.Subscription.FeedUrl == card.FeedUrl);
        personalCards = [.. Subscriptions.Select(sub => catalogCards.FirstOrDefault(card => card.FeedUrl == sub.Subscription.FeedUrl)
            ?? new PodcastCardViewModel(sub))];
        foreach (PodcastSubscriptionItem sub in Subscriptions) sub.PropertyChanged += OnSubscriptionNewCountChanged;
        if (SelectedPodcast is { } selected)
            SelectedPodcast = catalogCards.Concat(personalCards).FirstOrDefault(card => card.FeedUrl == selected.FeedUrl);
        FilterPodcasts();
        NotifyPodcastDetails();
    }

    private void OnSubscriptionNewCountChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(PodcastSubscriptionItem.NewCount)) return;
        foreach (PodcastCardViewModel card in catalogCards.Concat(personalCards).Distinct().Where(card => card.Subscription == sender)) card.NotifyNewCount();
    }

    private void FilterPodcasts()
    {
        string query = CatalogSearch.Trim();
        IEnumerable<PodcastCardViewModel> pool = MyPodcastsOnly ? personalCards : catalogCards;
        List<PodcastCardViewModel> searched = [.. pool.Where(card =>
            (SelectedLanguage?.Code is not { } language || card.Language == language) &&
            (query.Length == 0 || card.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                card.Author.Contains(query, StringComparison.CurrentCultureIgnoreCase) || card.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase)))];
        string? category = SelectedCategory?.Key;
        List<PodcastCategoryChoice> categories = [new(null, Loc.Get("Pod.AllPodcasts"), searched.Count)];
        categories.AddRange(searched.GroupBy(card => card.Category).OrderBy(group => PodcastCatalog.CategoryName(group.Key), StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new PodcastCategoryChoice(group.Key, PodcastCatalog.CategoryName(group.Key), group.Count())));
        // Keep an active category even when a search has no results in it.
        if (category is not null && categories.All(choice => choice.Key != category))
            categories.Add(new(category, PodcastCatalog.CategoryName(category), 0));
        updatingCategories = true;
        try
        {
            Categories.ReplaceAll(categories.Where(choice => choice.Key is null || choice.Key == category || choice.Name.Contains(CategorySearch.Trim(), StringComparison.CurrentCultureIgnoreCase)));
            SelectedCategory = Categories.First(choice => choice.Key == category);
        }
        finally { updatingCategories = false; }
        IEnumerable<PodcastCardViewModel> shown = searched.Where(card => category is null || card.Category == category);
        if (CatalogSortIndex == 1) shown = shown.OrderBy(card => card.Title, StringComparer.CurrentCultureIgnoreCase);
        PodcastCards.ReplaceAll(shown);
        OnPropertyChanged(nameof(IsCatalogEmpty));
    }

    public void BackToPodcasts()
    {
        previewVersion++;
        previewOperation?.Cancel();
        IsPreviewLoading = false;
        IsDetailsOpen = false;
        IsDownloadsView = false;
        IsDownloadsLoading = false;
    }

    public Task OpenPodcastAsync(PodcastCardViewModel card) => RunTracked(async () =>
    {
        BackToPodcasts();
        SelectedPodcast = card;
        StatusMessage = card.Title;
        IsDetailsOpen = true;
        SearchText = ""; DownloadedOnly = false; UnplayedOnly = false;
        if (card.Subscription is { } subscription)
        {
            if (SelectedSubscription == subscription) episodeLoad = RunTracked(() => LoadSelectedEpisodesAsync(subscription));
            else SelectedSubscription = subscription;
            await episodeLoad;
            await EnsurePodcastCoverAsync(card);
            return;
        }
        SelectedSubscription = null;
        PublishEpisodes([]);
        int version = ++previewVersion;
        using CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        previewOperation = source;
        IsPreviewLoading = true;
        try
        {
            PodcastFeed feed = await service.PreviewAsync(card.FeedUrl, source.Token);
            if (shutdown || version != previewVersion || source.IsCancellationRequested) return;
            // Preview rows have no persistent subscription and cannot trigger storage/download operations.
            PublishEpisodes([.. feed.Episodes.OrderByDescending(episode => episode.Published).Select(episode => new PodcastEpisodeItem(
                new StoredPodcastEpisode(Guid.Empty, episode.Id, episode.Title, episode.Enclosure, episode.MediaType, episode.Length,
                    episode.Published, episode.Duration, episode.Description, ImageUrl: episode.Image), PodcastEpisodeState.NotDownloaded))]);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!shutdown && version == previewVersion) StatusMessage = Loc.Format("Pod.PreviewFailed", exception.Message); }
        finally
        {
            if (previewOperation == source) previewOperation = null;
            if (!shutdown && version == previewVersion) IsPreviewLoading = false;
        }
        await EnsurePodcastCoverAsync(card);
    });

    public async Task SubscribeToPodcastAsync(PodcastCardViewModel? card)
    {
        if (card is null || IsBusy || shutdown) return;
        if (card.IsSubscribed) { await OpenPodcastAsync(card); return; }
        FeedUrl = card.FeedUrl.AbsoluteUri;
        await SubscribeAsync();
    }

    public async Task EnsurePodcastCoverAsync(PodcastCardViewModel? card)
    {
        if (card is null || covers is null || shutdown || card.CoverRequested || card.Cover is not null) return;
        Uri? url = card.Recommendation?.ArtworkUrl;
        if (url is null && card.Subscription == SelectedSubscription) url = cachedEpisodes.Select(item => item.CoverUrl).FirstOrDefault(uri => uri is not null);
        if (url is null) return;
        card.CoverRequested = true;
        try
        {
            var bitmap = await covers.LoadAsync(url, lifetime.Token);
            if (!shutdown) card.Cover = bitmap;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* The initials tile remains when artwork is unavailable. */ }
    }

    public async Task PlayLatestAsync()
    {
        PodcastEpisodeItem? latest = cachedEpisodes.OrderByDescending(item => item.Episode.Published).FirstOrDefault();
        if (latest is not null) await PlayAsync(latest);
    }

    private void SyncPodcastDetails(PodcastSubscriptionItem? subscription)
    {
        if (subscription is null) return;
        previewVersion++;
        previewOperation?.Cancel();
        IsPreviewLoading = false;
        SelectedPodcast = catalogCards.Concat(personalCards).FirstOrDefault(card => card.FeedUrl == subscription.Subscription.FeedUrl)
            ?? new PodcastCardViewModel(subscription);
        NotifyPodcastDetails();
    }

    private void NotifyPodcastDetails()
    {
        OnPropertyChanged(nameof(IsPreview)); OnPropertyChanged(nameof(DetailsTitle)); OnPropertyChanged(nameof(DetailsDescription));
    }
}
