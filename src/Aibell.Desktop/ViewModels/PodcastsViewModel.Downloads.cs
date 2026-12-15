using Aibell.Desktop.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Aibell.Desktop.ViewModels;

public sealed partial class PodcastsViewModel
{
    public BulkObservableCollection<DownloadedPodcastChoice> DownloadedPodcasts { get; } = [];
    private bool updatingDownloadedPodcasts;

    [ObservableProperty] private DownloadedPodcastChoice? selectedDownloadedPodcast;

    partial void OnSelectedDownloadedPodcastChanged(DownloadedPodcastChoice? value)
    {
        if (updatingDownloadedPodcasts) return;
        OnPropertyChanged(nameof(IsFiltered));
        ApplyEpisodeFilter();
    }

    private void RebuildDownloadedPodcasts()
    {
        Guid? selected = SelectedDownloadedPodcast?.Id;
        List<PodcastEpisodeItem> inventory = [.. AvailableEpisodes];
        List<DownloadedPodcastChoice> choices = [new(null, Loc.Get("Pod.AllPodcasts"), inventory.Count)];
        choices.AddRange(inventory.GroupBy(item => item.Episode.SubscriptionId)
            .Select(group => new DownloadedPodcastChoice(group.Key, group.First().ShowTitle, group.Count()))
            .OrderBy(choice => choice.Name, StringComparer.CurrentCultureIgnoreCase));
        updatingDownloadedPodcasts = true;
        try
        {
            DownloadedPodcasts.ReplaceAll(choices);
            SelectedDownloadedPodcast = choices.FirstOrDefault(choice => choice.Id == selected) ?? choices[0];
        }
        finally { updatingDownloadedPodcasts = false; }
        OnPropertyChanged(nameof(IsFiltered));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCatalogTabActive), nameof(IsMyPodcastsTabActive), nameof(EpisodeSearchPlaceholder), nameof(EmptyEpisodesText))]
    private bool isDownloadsView;

    [ObservableProperty] private bool isDownloadsLoading;

    public bool IsCatalogTabActive => !IsDownloadsView && !MyPodcastsOnly;
    public bool IsMyPodcastsTabActive => !IsDownloadsView && MyPodcastsOnly;
    public string EpisodeSearchPlaceholder => IsDownloadsView ? Loc.Get("Pod.SearchDownloads") : Loc.Get("Pod.SearchPlaceholder");
    public string EmptyEpisodesText => IsDownloadsView ? Loc.Get("Pod.NoDownloads") : Loc.Get("Pod.NoEpisodes");

    private IEnumerable<PodcastEpisodeItem> AvailableEpisodes => IsDownloadsView
        ? cachedEpisodes.Where(item => item.State is PodcastEpisodeState.Downloaded or PodcastEpisodeState.Deleting)
        : cachedEpisodes;

    /// <summary>Reads all owned downloads from the local library; never refreshes a feed or requests media.</summary>
    public Task ShowDownloadsAsync() => RunTracked(async () =>
    {
        BackToPodcasts();
        IsDownloadsView = true;
        IsDetailsOpen = true;
        SelectedSubscription = null;
        SelectedPodcast = null;
        SelectedEpisode = null;
        SearchText = ""; DownloadedOnly = false; UnplayedOnly = false;
        PublishEpisodes([]);
        StatusMessage = Loc.Get("Pod.Downloads");
        episodeLoad = RunTracked(LoadDownloadedEpisodesAsync);
        await episodeLoad;
    });

    private async Task LoadDownloadedEpisodesAsync()
    {
        int version = ++selectionVersion;
        if (shutdown || !IsDownloadsView) return;
        IsDownloadsLoading = true;
        var selected = SelectedEpisode is { } selection ? (selection.Episode.SubscriptionId, selection.EpisodeId) : ((Guid, string)?)null;
        Dictionary<(Guid, string), PodcastEpisodeItem> previous = cachedEpisodes.ToDictionary(item => (item.Episode.SubscriptionId, item.EpisodeId));
        List<PodcastEpisodeItem> downloaded = [];
        try
        {
            foreach (PodcastSubscriptionItem subscription in Subscriptions.ToArray())
            {
                var stored = await service.ListEpisodesAsync(subscription.Id, lifetime.Token);
                if (shutdown || !IsDownloadsView || version != selectionVersion) return;
                foreach (var episode in stored)
                {
                    if (episode.LocalPath is null || StateOf(episode) != PodcastEpisodeState.Downloaded) continue;
                    var key = (episode.SubscriptionId, episode.EpisodeId);
                    PodcastEpisodeItem row;
                    if (inFlight.TryGetValue(key, out var active)) { active.Update(episode); row = active; }
                    else if (previous.TryGetValue(key, out var existing)) { existing.Update(episode); row = existing; }
                    else row = new(episode, PodcastEpisodeState.Downloaded);
                    row.ShowTitle = subscription.Title;
                    downloaded.Add(row);
                }
            }
            if (shutdown || !IsDownloadsView || version != selectionVersion) return;
            PublishEpisodes(downloaded);
            SelectedEpisode = selected is { } identity
                ? Episodes.FirstOrDefault(item => (item.Episode.SubscriptionId, item.EpisodeId) == identity) : null;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        { if (!shutdown && IsDownloadsView && version == selectionVersion) StatusMessage = Loc.Format("Pod.CachedFailed", exception.Message); }
        finally { if (!shutdown && version == selectionVersion) IsDownloadsLoading = false; }
    }

    private PodcastSubscriptionItem? EpisodeOwner(PodcastEpisodeItem item) =>
        Subscriptions.FirstOrDefault(subscription => subscription.Id == item.Episode.SubscriptionId);

    private bool IsEpisodeInWorkspace(PodcastEpisodeItem item) => IsDownloadsView || IsPreview
        ? cachedEpisodes.Contains(item)
        : SelectedSubscription?.Id == item.Episode.SubscriptionId;

    public Task OpenEpisodePodcastAsync(PodcastEpisodeItem item) => EpisodeOwner(item) is { } owner
        ? OpenPodcastAsync(personalCards.FirstOrDefault(card => card.Subscription?.Id == owner.Id) ?? new PodcastCardViewModel(owner))
        : Task.CompletedTask;
}

public sealed record DownloadedPodcastChoice(Guid? Id, string Name, int Count);
