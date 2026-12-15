using System.Text.Json;
using Aibell.Desktop.Localization;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Aibell.Desktop.ViewModels;

/// <summary>A recommendation is metadata, never an automatically created subscription.</summary>
public sealed record PodcastRecommendation(string Id, string Title, string Author, string Description,
    string Category, string Language, Uri FeedUrl, Uri ArtworkUrl, Uri SourceUrl);

public static class PodcastCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    public static IReadOnlyList<PodcastRecommendation> All { get; } = Load();

    private static PodcastRecommendation[] Load()
    {
        using Stream stream = typeof(PodcastCatalog).Assembly.GetManifestResourceStream("Aibell.Desktop.Podcasts.catalog.json")
            ?? throw new InvalidOperationException("The bundled podcast catalog is missing.");
        return JsonSerializer.Deserialize<PodcastRecommendation[]>(stream, JsonOptions)
            ?? throw new InvalidOperationException("The bundled podcast catalog is empty.");
    }

    public static string CategoryName(string? category) => category switch
    {
        "Technology" => Loc.Get("Pod.Category.Technology"), "Games" => Loc.Get("Pod.Category.Games"),
        "History" => Loc.Get("Pod.Category.History"), "Science" => Loc.Get("Pod.Category.Science"),
        "Investments" => Loc.Get("Pod.Category.Investments"), "News" => Loc.Get("Pod.Category.News"),
        "Interviews" => Loc.Get("Pod.Category.Interviews"), _ => Loc.Get("Pod.Category.Miscellaneous")
    };
    public static string LanguageName(string? language) => language switch
    {
        "pt-BR" => "Português", "en" => "English", "it" => "Italiano", _ => Loc.Get("Pod.LanguageUnknown")
    };
}

public sealed partial class PodcastCardViewModel : ObservableObject
{
    public PodcastCardViewModel(PodcastRecommendation recommendation) => Recommendation = recommendation;
    public PodcastCardViewModel(PodcastSubscriptionItem subscription) => this.subscription = subscription;
    public PodcastRecommendation? Recommendation { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSubscribed), nameof(StarText), nameof(StarTip), nameof(NewCount), nameof(HasNew),
        nameof(NewText), nameof(Title), nameof(Description))]
    private PodcastSubscriptionItem? subscription;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCover), nameof(ShowInitials))]
    private Bitmap? cover;

    internal bool CoverRequested { get; set; }
    public Uri FeedUrl => Recommendation?.FeedUrl ?? Subscription!.Subscription.FeedUrl;
    public string Title => Recommendation?.Title ?? Subscription!.Title;
    public string Author => Recommendation?.Author ?? "";
    public string Description => Recommendation?.Description ?? Application.Podcasts.PodcastNotes.ToPlainText(Subscription!.Subscription.Description);
    public string Category => Recommendation?.Category ?? "Other";
    public string CategoryText => PodcastCatalog.CategoryName(Category);
    public string Language => Recommendation?.Language ?? "";
    public string LanguageText => PodcastCatalog.LanguageName(Language);
    public string Initials => string.Concat(Title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(word => word[0])).ToUpperInvariant();
    public IBrush TileBrush => Category switch
    {
        "Technology" => Brushes.SlateBlue, "Games" => Brushes.DarkOrange, "History" => Brushes.Sienna,
        "Science" => Brushes.SeaGreen, "Investments" => Brushes.Teal, "News" => Brushes.SteelBlue, _ => Brushes.MediumVioletRed
    };
    public bool HasCover => Cover is not null;
    public bool ShowInitials => Cover is null;
    public bool IsSubscribed => Subscription is not null;
    public string StarText => IsSubscribed ? "★" : "☆";
    public string StarTip => IsSubscribed ? Loc.Get("Pod.SubscriptionDetails") : Loc.Get("Pod.Subscribe");
    public int NewCount => Subscription?.NewCount ?? 0;
    public bool HasNew => NewCount > 0;
    public string NewText => Loc.Format("Pod.CardNew", NewCount);

    internal void NotifyNewCount()
    {
        OnPropertyChanged(nameof(NewCount)); OnPropertyChanged(nameof(HasNew)); OnPropertyChanged(nameof(NewText));
    }
}

public sealed record PodcastCategoryChoice(string? Key, string Name, int Count);
public sealed record PodcastLanguageChoice(string? Code, string Name);
